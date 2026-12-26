namespace BitNest.Tests.Frontend;

// Search, filters and sort on the main page (FrontEnd/main.js) against GET /api/files (files API contract v1).
// The plain list (nothing searched, filtered or sorted) stays on GET /Storage/{page} with the pager, by the
// owner's decision; these tests pin the transitions between the two.
public class FileSearchUiTests
{
    private const string Collections = """
        [{ id: 3, name: 'Team', isCreator: false, createdBy: 'alice', canViewDownload: true, canAdd: false, canRemove: true, fileCount: 2, memberCount: 0 },
         { id: 5, name: 'Mine', isCreator: true, createdBy: 'me', canViewDownload: true, canAdd: true, canRemove: true, fileCount: 2, memberCount: 2 }]
        """;

    // One page of /api/files results.
    private const string Found = """
        { items: [
            { id: 11, fileName: 'Bericht Q4.PDF', extension: 'pdf', type: 'document', size: 1536, uploadedAt: '2026-12-20T09:15:00.123456Z',
              isOwner: true, canDelete: true, collections: [{ id: 3, name: 'Team', canOpen: true, canUnlink: true }] },
            { id: 17, fileName: 'scan', extension: '', type: 'other', size: 2048, uploadedAt: null,
              isOwner: false, canDelete: false, collections: [] }],
          nextCursor: null, hasMore: false }
        """;

    private const string Nothing = "{ items: [], nextCursor: null, hasMore: false }";

    private const string Helpers = """
        const search = async (text, enter = true) => {
            element('fileSearchInput').value = text;
            if (enter) element('fileSearchInput').dispatch('keydown', { key: 'Enter' });
            else { element('fileSearchInput').dispatch('input'); await runTimers(); }
            await tick();
        };
        const names = () => element('fileList').querySelectorAll('.file-name-container').map(c => c.textContent);
        const pagerHidden = () => element('pageIndicator').parentElement.classList.contains('view-hidden');
        const tabs = () => element('collectionBar').querySelectorAll('.collection-tab');
        const page = (ids, cursor) => ({ items: ids.map(id => ({ id, fileName: `f${id}.bin`, size: 1, uploadedAt: null, isOwner: true, canDelete: true, collections: [] })),
            nextCursor: cursor ?? null, hasMore: Boolean(cursor) });
        """;

    private static Task Run(string assertions, string files = "[]", string search = "") => FrontendScript.Run("main",
        (search == "" ? MainPageFileFlowTests.SignedIn(files, collections: Collections) : "") + Helpers + assertions,
        persistedSession: true, search: search);

    [Fact]
    public Task Plain_main_page_keeps_the_old_route_order_and_pager() => Run("""
        assert.equal(requests[2].path, '/Storage/1');
        assert.equal(requests[2].search, '?unsorted=true');
        assert.equal(element('sortSelect').value, '');
        assert.equal(element('sortOrderButton').disabled, true);
        assert.equal(hidden('searchSummary'), true);
        assert.equal(hidden('loadMoreRow'), true);
        assert.equal(window.location.search, '');
        assert.ok(requests.every(r => r.path !== '/api/files'));
        """);

    [Fact]
    public Task Typing_searches_once_after_the_pause_across_all_files_and_clearing_returns_to_the_plain_list() => Run($$"""
        element('fileSearchInput').value = 'a';
        element('fileSearchInput').dispatch('input');
        element('fileSearchInput').value = 'ab';
        element('fileSearchInput').dispatch('input');
        await search('  abc ', false);
        assert.equal(pending.length, 1, 'one request for the whole burst of typing');
        assert.equal(pending[0].path, '/api/files');
        assert.deepEqual(query(pending[0]), { scope: 'all', q: 'abc' });
        assert.equal(header(pending[0], 'Authorization'), 'Bearer ' + tokens.accessToken);
        await respond(200, {{Found}});
        assert.equal(element('searchSummaryText').textContent, 'Search results in all your files');
        assert.equal(hidden('searchSummary'), false);
        assert.equal(pagerHidden(), true);
        assert.equal(window.location.search, '?q=abc');

        await search('', false);
        assert.equal(pending[0].path, '/Storage/1');
        assert.equal(pending[0].search, '?unsorted=true');
        await respond(200, []);
        assert.equal(hidden('searchSummary'), true);
        assert.equal(window.location.search, '');
        assert.equal(element('filesEmpty').textContent, 'No unsorted files. Drop one above to upload it.');
        """);

    [Fact]
    public Task Results_show_upload_dates_and_a_dash_when_unknown() => Run($$"""
        await search('b');
        await respond(200, {{Found}});
        const rows = element('fileList').children;
        assert.deepEqual(names(), ['Bericht Q4.PDF', 'scanShared with you']);
        assert.equal(rows[0].querySelector('.file-size').textContent, '1.5 KB');
        const dated = rows[0].querySelector('.file-date');
        assert.ok(dated.textContent.includes('2026'), dated.textContent);
        assert.ok(!dated.textContent.includes('Invalid'));
        assert.equal(rows[1].querySelector('.file-date').textContent, '—');
        assert.equal(rows[1].querySelector('.file-date').title, 'Upload date unknown');
        // Actions work as in the plain list; outside a collection nothing is removed from one.
        assert.deepEqual(menuLabels(rows[0]), ['Download', 'Share', 'Collections', 'Delete']);
        assert.deepEqual(rows[0].querySelectorAll('.collection-chip').map(c => c.textContent), ['Team']);
        """);

    [Fact]
    public Task A_late_answer_to_an_older_search_is_not_drawn() => Run("""
        await search('old');
        await search('new');
        assert.deepEqual(pending.map(r => query(r).q), ['old', 'new']);
        await respondAt(1, 200, page([2]));
        await respond(200, page([1]));
        assert.deepEqual(names(), ['f2.bin']);
        """);

    [Fact]
    public Task Load_more_appends_the_next_page_and_any_change_starts_over_without_a_cursor() => Run("""
        await search('f');
        await respond(200, page([1, 2], 'CUR1'));
        assert.equal(hidden('loadMoreRow'), false);
        element('loadMoreButton').click();
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'all', q: 'f', cursor: 'CUR1' });
        assert.equal(element('loadMoreButton').disabled, true);
        await respond(200, page([3]));
        assert.deepEqual(names(), ['f1.bin', 'f2.bin', 'f3.bin']);
        assert.equal(hidden('loadMoreRow'), true);

        element('sortSelect').value = 'name';
        element('sortSelect').dispatch('change');
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'all', q: 'f', sort: 'name', order: 'asc' });
        assert.equal(element('fileList').children.length, 0, 'the list is cleared');
        await respond(200, page([4], 'CUR2'));

        // An upload reloads the first page too.
        element('fileInput').files = [fakeFile('n.txt', 1)];
        element('fileInput').dispatch('change');
        await runTimers();
        await respondXhr(200);
        assert.deepEqual(query(pending[0]), { scope: 'all', q: 'f', sort: 'name', order: 'asc' });
        await respond(200, page([4]));
        await respondTo('GET', '/auth/me', 200, { id: 7, usedBytes: 1 });
        await respondTo('GET', '/api/collections', 200, []);
        """);

    [Theory]
    [InlineData("cursor_mismatch")]
    [InlineData("invalid_cursor")]
    public Task A_rejected_cursor_reloads_the_first_page_exactly_once(string code) => Run($$"""
        await search('f');
        await respond(200, page([1], 'STALE'));
        element('loadMoreButton').click();
        await tick();
        await respond(400, { code: '{{code}}', field: 'cursor', message: 'x' });
        assert.equal(pending.length, 1);
        assert.deepEqual(query(pending[0]), { scope: 'all', q: 'f' });
        await respond(200, page([1, 2]));
        assert.deepEqual(names(), ['f1.bin', 'f2.bin']);
        """);

    [Fact]
    public Task Invalid_search_and_empty_results_say_so_and_clear_filters_restores_the_plain_list() => Run("""
        await search('zzz');
        await respond(200, { items: [], nextCursor: null, hasMore: false });
        assert.equal(element('filesEmpty').textContent, 'No files match.');
        assert.equal(hidden('filesEmpty'), false);
        assert.equal(hidden('clearFiltersButton'), false);

        await search('a b c d e f g h i j k');
        await respond(400, { code: 'invalid_parameter', field: 'q', message: 'Too many words.' });
        assert.equal(element('filesEmpty').textContent, 'Invalid search.');
        assert.equal(hidden('appContainer'), false);

        element('clearFiltersButton').click();
        await tick();
        assert.equal(pending[0].path, '/Storage/1');
        assert.equal(pending[0].search, '?unsorted=true');
        await respond(200, []);
        assert.equal(element('fileSearchInput').value, '');
        assert.equal(hidden('searchSummary'), true);
        assert.equal(pagerHidden(), true, 'one short page needs no pager');
        assert.equal(window.location.search, '');
        """);

    [Fact]
    public Task A_sort_alone_reorders_unsorted_without_widening_it_and_default_order_returns_to_the_pager() => Run("""
        element('sortSelect').value = 'size';
        element('sortSelect').dispatch('change');
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'unsorted', sort: 'size', order: 'desc' });
        await respond(200, page([1]));
        assert.equal(hidden('searchSummary'), true, 'a sort is not a search');
        assert.equal(pagerHidden(), true);
        assert.equal(element('sortOrderButton').disabled, false);
        assert.equal(window.location.search, '?sort=size');

        element('sortOrderButton').click();
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'unsorted', sort: 'size', order: 'asc' });
        await respond(200, page([1]));
        assert.equal(window.location.search, '?sort=size&order=asc');

        // A new sort starts in its own default direction.
        element('sortSelect').value = 'uploaded';
        element('sortSelect').dispatch('change');
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'unsorted', sort: 'uploaded', order: 'desc' });
        await respond(200, page([1]));

        element('sortSelect').value = '';
        element('sortSelect').dispatch('change');
        await tick();
        assert.equal(pending[0].path, '/Storage/1');
        assert.equal(pending[0].search, '?unsorted=true');
        await respond(200, Array.from({ length: 50 }, (_, i) => ({ Id: i + 1, FileName: `f${i}.txt`, Size: 1, IsOwner: true })));
        assert.equal(pagerHidden(), false, 'a full page brings the pager back');
        assert.equal(element('nextPageButton').disabled, false);
        assert.equal(element('fileList').querySelector('.file-date'), null, 'the plain list has no date column');
        assert.equal(element('sortOrderButton').disabled, true);
        assert.equal(hidden('loadMoreRow'), true);
        assert.equal(window.location.search, '');
        """);

    [Fact]
    public Task Type_filter_choices_come_from_the_server_and_combine() => Run("""
        assert.equal(element('typeFilterSummary').textContent, 'All types');
        element('typeToggle').click();
        await tick();
        await respondTo('GET', '/api/files/types', 200, { categories: [
            { type: 'image', extensions: ['png', 'jpg'] }, { type: 'video', extensions: ['mp4'] }, { type: 'other', extensions: [] }] });
        const boxes = element('typeFilterOptions').querySelectorAll('input');
        assert.deepEqual(boxes.map(b => b.value), ['image', 'video', 'other']);
        assert.deepEqual(element('typeFilterOptions').querySelectorAll('span').map(s => s.textContent), ['Images', 'Videos', 'Other']);

        boxes[1].checked = true;
        boxes[1].dispatch('change');
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'all', type: 'video' });
        await respond(200, page([]));
        boxes[0].checked = true;
        boxes[0].dispatch('change');
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'all', type: 'image,video' });
        await respond(200, page([]));
        assert.equal(element('typeFilterSummary').textContent, '2 types');
        assert.equal(window.location.search, '?type=image%2Cvideo');

        assert.equal(element('typeToggle').getAttribute('aria-label'), 'Filter by type: Images, Videos');

        // Closing and reopening keeps the choice and does not ask again.
        element('typeToggle').click();
        element('typeToggle').click();
        await tick();
        assert.equal(pending.length, 0);
        assert.deepEqual(element('typeFilterOptions').querySelectorAll('input').map(b => b.checked), [true, true, false]);
        """);

    [Fact]
    public Task Filters_sit_behind_icons_above_the_files_panel_and_open_one_at_a_time() => Run("""
        const panels = { searchToggle: 'searchPanel', typeToggle: 'typePanel', dateToggle: 'datePanel', sortToggle: 'sortPanel' };
        const toolbar = element('fileToolbar');
        // Outside the files panel, above it.
        assert.equal(toolbar.closest('.files-card'), null);
        assert.equal(toolbar.parentElement.querySelector('.files-card').querySelector('#fileList') !== null, true);
        // Closed by default: no field takes room.
        for (const [toggle, panel] of Object.entries(panels)) {
            assert.equal(element(toggle).getAttribute('aria-expanded'), 'false');
            assert.equal(element(toggle).getAttribute('aria-controls'), panel);
            assert.equal(hidden(panel), true);
        }
        assert.deepEqual(Object.keys(panels).map(t => element(t).getAttribute('aria-label')),
            ['Search by name', 'Filter by type', 'Filter by upload date', 'Sort']);

        // An icon opens its field and moves focus into it; another icon swaps the field.
        let focused = null;
        element('fileSearchInput').focus = () => { focused = 'fileSearchInput'; };
        element('searchToggle').focus = () => { focused = 'searchToggle'; };
        element('searchToggle').click();
        assert.equal(element('searchToggle').getAttribute('aria-expanded'), 'true');
        assert.equal(hidden('searchPanel'), false);
        assert.equal(focused, 'fileSearchInput');
        await search('report');
        await respond(200, page([1]));
        element('sortToggle').click();
        assert.equal(hidden('searchPanel'), true);
        assert.equal(hidden('sortPanel'), false);
        assert.equal(element('searchToggle').getAttribute('aria-expanded'), 'false');

        // Closing keeps the value; the icon shows that the search is in use.
        element('sortToggle').click();
        assert.equal(hidden('sortPanel'), true);
        assert.equal(element('fileSearchInput').value, 'report');
        assert.equal(element('searchToggle').classList.contains('is-active'), true);
        assert.equal(element('searchToggle').getAttribute('aria-label'), 'Search by name: "report"');
        assert.equal(element('sortToggle').classList.contains('is-active'), false);
        assert.equal(hidden('searchSummary'), false, 'the explicit reset stays visible while fields are closed');
        assert.equal(pending.length, 0, 'opening and closing fields sends nothing');

        // Escape closes the open field and returns focus to its icon.
        element('searchToggle').click();
        focused = null;
        documentEvents.dispatch('keydown', { key: 'Escape' });
        assert.equal(hidden('searchPanel'), true);
        assert.equal(element('searchToggle').getAttribute('aria-expanded'), 'false');
        assert.equal(focused, 'searchToggle');

        // Sort and its direction live in one field; the icon names both.
        element('sortSelect').value = 'name';
        element('sortSelect').dispatch('change');
        await tick();
        await respond(200, page([1]));
        element('sortOrderButton').click();
        await tick();
        await respond(200, page([1]));
        assert.equal(element('sortToggle').getAttribute('aria-label'), 'Sort: Name, descending');
        element('periodSelect').value = 'today';
        element('periodSelect').dispatch('change');
        await tick();
        await respond(200, page([]));
        assert.equal(element('dateToggle').getAttribute('aria-label'), 'Filter by upload date: Today');

        // Clear filters resets search and filters, not the sort, and unmarks their icons.
        element('clearFiltersButton').click();
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'unsorted', sort: 'name', order: 'desc' });
        await respond(200, page([1]));
        assert.deepEqual(['searchToggle', 'typeToggle', 'dateToggle', 'sortToggle'].map(t => element(t).classList.contains('is-active')),
            [false, false, false, true]);
        """);

    [Theory]
    [InlineData("UTC")]
    [InlineData("Europe/Kyiv")]
    [InlineData("America/Los_Angeles")]
    public Task Upload_periods_run_from_local_midnight_and_are_sent_in_utc(string timeZone) => Run($$"""
        process.env.TZ = '{{timeZone}}';
        const midnight = days => { const d = new Date(); d.setHours(0, 0, 0, 0); d.setDate(d.getDate() + days); return d.toISOString(); };
        element('periodSelect').value = '7d';
        element('periodSelect').dispatch('change');
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'all', uploadedFrom: midnight(-6), uploadedTo: midnight(1) });
        assert.match(query(pending[0]).uploadedFrom, /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/);
        await respond(200, page([]));

        element('periodSelect').value = 'custom';
        element('periodSelect').dispatch('change');
        assert.equal(hidden('customRange'), false);
        assert.equal(pending.length, 0, 'choosing a custom range waits for its dates');
        element('fromDateInput').value = '2026-12-01';
        element('toDateInput').value = '2026-12-03';
        element('toDateInput').dispatch('change');
        await tick();
        const local = s => { const [y, m, d] = s.split('-').map(Number); return new Date(y, m - 1, d).toISOString(); };
        assert.deepEqual(query(pending[0]), { scope: 'all', uploadedFrom: local('2026-12-01'), uploadedTo: local('2026-12-04') });
        await respond(200, page([]));
        assert.equal(window.location.search, '?from=2026-12-01&to=2026-12-03');

        element('periodSelect').value = '';
        element('periodSelect').dispatch('change');
        await tick();
        assert.equal(pending[0].path, '/Storage/1');
        await respond(200, []);
        assert.equal(hidden('customRange'), true);
        """);

    [Fact]
    public Task Reload_restores_the_search_from_the_address() => FrontendScript.Run("main", Helpers + """
        await respondTo('POST', '/auth/refresh', 200, tokens);
        await respondTo('GET', '/auth/me', 200, { id: 7, usedBytes: 0 });
        assert.equal(pending[0].path, '/api/files');
        assert.deepEqual(query(pending[0]), { scope: 'all', q: 'x', type: 'image', sort: 'name', order: 'asc' });
        await respond(200, page([1]));
        await respondTo('GET', '/api/collections', 200, []);
        assert.equal(element('fileSearchInput').value, 'x');
        assert.equal(element('typeFilterSummary').textContent, 'Images');
        assert.equal(element('sortSelect').value, 'name');
        // Unknown values are dropped from the address.
        assert.equal(window.location.search, '?q=x&type=image&sort=name');
        """, persistedSession: true, search: "?q=x&type=image,bogus&sort=name&order=sideways");

    [Fact]
    public Task Back_returns_to_the_previous_state() => Run("""
        await search('one');
        await respond(200, page([1]));
        element('sortSelect').value = 'name';
        element('sortSelect').dispatch('change');
        await tick();
        await respond(200, page([1]));
        assert.equal(window.location.search, '?q=one&sort=name');

        await goBack();
        assert.deepEqual(query(pending[0]), { scope: 'all', q: 'one' });
        await respond(200, page([1]));
        assert.equal(element('sortSelect').value, '');
        assert.equal(element('fileSearchInput').value, 'one');

        await goBack();
        assert.equal(pending[0].path, '/Storage/1');
        assert.equal(pending[0].search, '?unsorted=true');
        await respond(200, []);
        assert.equal(element('fileSearchInput').value, '');
        assert.equal(hidden('searchSummary'), true);
        """);

    [Fact]
    public Task Inside_a_collection_search_stays_in_it_and_moving_between_scopes_keeps_only_the_sort() => Run($$"""
        element('sortSelect').value = 'name';
        element('sortSelect').dispatch('change');
        await tick();
        await respond(200, page([1]));
        await search('q4');
        await respond(200, {{Found}});

        // A chip opens the collection: the search is dropped, the sort kept.
        element('fileList').children[0].querySelector('.collection-chip').click();
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'collection', collectionId: '3', sort: 'name', order: 'asc' });
        await respond(200, {{Found}});
        assert.equal(element('fileSearchInput').value, '');
        assert.equal(window.location.search, '?collection=3&sort=name');
        assert.deepEqual(menuLabels(element('fileList').children[0]), ['Download', 'Share', 'Collections', 'Remove from collection', 'Delete']);

        await search('q4');
        assert.deepEqual(query(pending[0]), { scope: 'collection', collectionId: '3', q: 'q4', sort: 'name', order: 'asc' });
        await respond(200, {{Nothing}});
        assert.equal(element('searchSummaryText').textContent, 'Search results in Team');

        // Back to the main page with a sort only: Unsorted, not all files.
        tabs()[0].click();
        await tick();
        assert.deepEqual(query(pending[0]), { scope: 'unsorted', sort: 'name', order: 'asc' });
        await respond(200, page([]));
        """);

    [Fact]
    public Task A_plain_collection_keeps_the_old_route_and_clearing_a_search_in_it_returns_there() => Run("""
        tabs()[1].click();
        await tick();
        assert.equal(pending[0].path, '/Storage/1');
        assert.equal(pending[0].search, '?collectionId=3');
        await respond(200, []);
        await search('x');
        assert.deepEqual(query(pending[0]), { scope: 'collection', collectionId: '3', q: 'x' });
        await respond(200, page([]));
        element('clearFiltersButton').click();
        await tick();
        assert.equal(pending[0].path, '/Storage/1');
        assert.equal(pending[0].search, '?collectionId=3');
        await respond(200, []);
        assert.equal(window.location.search, '?collection=3');
        """);

    [Fact]
    public Task A_collection_that_is_gone_falls_back_to_all_files_keeping_the_search() => Run("""
        tabs()[1].click();
        await tick();
        await respond(200, []);
        await search('x');
        await respond(404, { code: 'not_found', message: 'Not found.' });
        assert.deepEqual(query(pending[0]), { scope: 'all', q: 'x' });
        await respond(200, page([1]));
        assert.equal(tabs()[0].getAttribute('aria-pressed'), 'true');
        assert.equal(hidden('collectionHeader'), true);
        assert.equal(element('fileSearchInput').value, 'x');
        assert.equal(window.location.search, '?q=x');
        """);

    [Fact]
    public Task An_expired_token_is_refreshed_once_and_the_search_retried() => Run("""
        await search('x');
        await respond(401);
        await respondTo('POST', '/auth/refresh', 200, tokens);
        assert.deepEqual(query(pending[0]), { scope: 'all', q: 'x' });
        await respond(200, page([1]));
        assert.deepEqual(names(), ['f1.bin']);
        assert.equal(hidden('appContainer'), false);
        """);

    [Fact]
    public Task Control_characters_and_runs_of_spaces_are_normalized_before_sending() => Run("""
        await search('a\t\u0000b   c');
        assert.equal(query(pending[0]).q, 'a b c');
        await respond(200, page([]));
        """);
}
