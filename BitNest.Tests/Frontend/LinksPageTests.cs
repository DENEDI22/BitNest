namespace BitNest.Tests.Frontend;

// FrontEnd/links.js: the signed-in "Active Share Links" page (list, revoke, create upload slot).
public class LinksPageTests
{
    private const string DownloadLink = """
        { id: 5, fileId: 1, fileName: 'report.pdf', shareUrl: 'https://public.example/share.html?token=dl',
          createdAt: '2026-12-01T10:00:00Z', expiresAt: '2026-12-31T10:00:00Z', linkType: 'download',
          description: null, maxFileCount: null, uploadCount: 0 }
        """;

    private const string UploadSlot = """
        { id: 6, fileId: null, fileName: null, shareUrl: 'https://public.example/upload.html?token=up',
          createdAt: '2026-12-02T10:00:00Z', expiresAt: '2026-12-31T10:00:00Z', linkType: 'upload',
          description: '<b>Event</b> photos', maxFileCount: 5, uploadCount: 1 }
        """;

    // Signs in from a persisted session and answers the links request with `links`.
    private static string SignedIn(string links = $"[{DownloadLink}, {UploadSlot}]") => $$"""
        await respondTo('POST', '/auth/refresh', 200, tokens);
        await respondTo('GET', '/auth/me', 200, { id: 7, isAdmin: false });
        assert.equal(hidden('appContainer'), false);
        assert.equal(hidden('authLoadingGate'), true);
        assert.equal(header(pending[0], 'Authorization'), 'Bearer ' + tokens.accessToken);
        await respondTo('GET', '/api/sharepoint/links', 200, {{links}});
        """;

    private static Task Run(string assertions) => FrontendScript.Run("links", assertions, persistedSession: true);

    private const string Rows = "element('linksListContainer').querySelectorAll('tbody tr')";

    [Fact]
    public Task Without_session_redirects_to_login_without_requests() => FrontendScript.Run("links", """
        assert.equal(window.location.href, 'index.html');
        assert.equal(requests.length, 0);
        assert.equal(hidden('appContainer'), true);
        """);

    [Fact]
    public Task Lists_download_links_and_upload_slots_with_escaped_labels() => Run(SignedIn() + $$"""
        const rows = {{Rows}};
        assert.equal(rows.length, 2);
        const cells = rows.map(r => r.querySelectorAll('td').map(td => td.textContent.trim()));
        assert.equal(cells[0][0], 'report.pdf');
        assert.equal(cells[0][1], 'Download');
        assert.equal(cells[1][0], '<b>Event</b> photos', 'description is shown as text, not markup');
        assert.equal(rows[1].querySelector('b'), null);
        assert.equal(cells[1][1], 'Upload');
        assert.equal(rows[0].querySelector('.copy-url-btn').dataset.url, 'https://public.example/share.html?token=dl');
        rows[1].querySelector('.copy-url-btn').click();
        await tick();
        assert.deepEqual(clipboard, ['https://public.example/upload.html?token=up']);
        assert.equal(rows[1].querySelector('.copy-url-btn').textContent, 'Copied!');
        """);

    [Fact]
    public Task Collection_links_show_the_collection_and_how_many_files_they_share() => Run(SignedIn("""
        [{ id: 8, fileId: null, fileName: 'Trip', shareUrl: 'https://public.example/share.html?token=c',
           createdAt: '2026-12-01T10:00:00Z', expiresAt: '2026-12-31T10:00:00Z', linkType: 'collection',
           description: null, maxFileCount: null, uploadCount: 0, fileCount: 3 }]
        """) + $$"""
        const cells = {{Rows}}[0].querySelectorAll('td').map(td => td.textContent.trim().replace(/\s+/g, ' '));
        assert.equal(cells[0], 'Trip · 3 files');
        assert.equal(cells[1], 'Collection');
        """);

    [Fact]
    public Task Empty_list_shows_empty_state() => Run(SignedIn("[]") + """
        assert.match(element('linksListContainer').textContent, /No active links/);
        """);

    [Fact]
    public Task Failed_list_request_shows_error() => FrontendScript.Run("links", """
        await respond(200, tokens);
        await respond(200, { id: 7, isAdmin: false });
        await respondTo('GET', '/api/sharepoint/links', 500, {});
        assert.match(element('linksListContainer').textContent, /Links could not be loaded/);
        """, persistedSession: true);

    [Fact]
    public Task Expired_access_token_is_refreshed_and_list_request_retried() => FrontendScript.Run("links", """
        await respond(200, tokens);
        await respond(200, { id: 7, isAdmin: false });
        await respondTo('GET', '/api/sharepoint/links', 401, {});
        assert.deepEqual(JSON.parse(pending[0].options.body), { refreshToken: tokens.refreshToken });
        await respondTo('POST', '/auth/refresh', 200, { accessToken: tokens.accessToken, refreshToken: 'second-refresh' });
        await respondTo('GET', '/api/sharepoint/links', 200, []);
        assert.equal(window.localStorage.getItem('bitnest.refresh.local'), 'second-refresh');
        assert.match(element('linksListContainer').textContent, /No active links/);
        """, persistedSession: true);

    [Fact]
    public Task Revoke_deletes_link_removes_row_and_reloads_when_list_becomes_empty() => Run(SignedIn() + $$"""
        {{Rows}}[0].querySelector('.revoke-btn').click();
        await tick();
        assert.equal(confirms.length, 1);
        assert.equal(header(pending[0], 'Authorization'), 'Bearer ' + tokens.accessToken);
        await respondTo('DELETE', '/api/sharepoint/links/5', 204);
        assert.deepEqual({{Rows}}.map(r => r.dataset.linkId), ['6']);
        assert.equal(pending.length, 0, 'other rows remain, so no reload');
        {{Rows}}[0].querySelector('.revoke-btn').click();
        await tick();
        await respondTo('DELETE', '/api/sharepoint/links/6', 204);
        await respondTo('GET', '/api/sharepoint/links', 200, []);
        assert.match(element('linksListContainer').textContent, /No active links/);
        assert.deepEqual(alerts, []);
        """);

    [Fact]
    public Task Revoke_cancelled_in_confirmation_sends_nothing() => Run(SignedIn() + $$"""
        confirmAnswer = false;
        {{Rows}}[0].querySelector('.revoke-btn').click();
        await tick();
        assert.equal(pending.length, 0);
        assert.equal({{Rows}}.length, 2);
        """);

    [Fact]
    public Task Revoke_failure_alerts_and_keeps_row() => Run(SignedIn() + $$"""
        {{Rows}}[0].querySelector('.revoke-btn').click();
        await tick();
        await respondTo('DELETE', '/api/sharepoint/links/5', 404, {});
        assert.deepEqual(alerts, ['Failed to revoke link.']);
        assert.equal({{Rows}}.length, 2);
        """);

    [Fact]
    public Task Creating_upload_slot_posts_choices_shows_url_and_reloads_list() => Run(SignedIn("[]") + """
        element('newUploadSlotBtn').click();
        assert.equal(hidden('uploadSlotForm'), false);
        await tick();
        await respondTo('GET', '/api/collections', 200, []);
        assert.equal(hidden('uploadSlotCollectionsField'), true, 'no collections to offer');
        element('uploadSlotExpiryPresets').querySelectorAll('.preset-btn').find(b => b.dataset.hours === '24').click();
        element('uploadSlotCountPresets').querySelectorAll('.preset-btn').find(b => b.dataset.count === '5').click();
        assert.equal(element('uploadSlotCustomCount').value, '5');
        element('uploadSlotDescription').value = '  Event photos  ';
        const before = Date.now();
        element('createSlotBtn').click();
        await tick();
        assert.equal(element('createSlotBtn').disabled, true, 'button is disabled while the request runs');
        assert.equal(header(pending[0], 'Authorization'), 'Bearer ' + tokens.accessToken);
        assert.equal(header(pending[0], 'Content-Type'), 'application/json');
        const sent = JSON.parse(pending[0].options.body);
        assert.equal(sent.description, 'Event photos');
        assert.equal(sent.maxFileCount, 5);
        const hoursAhead = (Date.parse(sent.expiresAt) - before) / 3600000;
        assert.ok(hoursAhead > 23.9 && hoursAhead < 24.1, 'expiry should be 24 hours ahead, was ' + hoursAhead);
        await respondTo('POST', '/api/sharepoint/slots', 201, { id: 8, url: 'https://public.example/upload.html?token=new', expiresAt: sent.expiresAt });
        assert.equal(element('createSlotBtn').disabled, false);
        assert.equal(hidden('uploadSlotForm'), true);
        assert.equal(hidden('uploadSlotResult'), false);
        assert.equal(element('generatedSlotUrl').value, 'https://public.example/upload.html?token=new');
        assert.equal(element('uploadSlotDescription').value, '');
        assert.equal(element('uploadSlotCustomCount').value, '');
        await respondTo('GET', '/api/sharepoint/links', 200, []);
        element('copySlotUrlBtn').click();
        await tick();
        assert.deepEqual(clipboard, ['https://public.example/upload.html?token=new']);
        """);

    [Fact]
    public Task Creating_upload_slot_without_description_sends_null() => Run(SignedIn("[]") + """
        element('newUploadSlotBtn').click();
        await tick();
        await respondTo('GET', '/api/collections', 200, []);
        element('uploadSlotCustomExpiry').value = '2099-01-01T12:00';
        element('uploadSlotCustomExpiry').dispatch('change');
        element('uploadSlotCustomCount').value = '3';
        element('uploadSlotCustomCount').dispatch('input');
        element('createSlotBtn').click();
        await tick();
        const sent = JSON.parse(pending[0].options.body);
        assert.deepEqual(sent, { expiresAt: new Date('2099-01-01T12:00').toISOString(), description: null, maxFileCount: 3, collectionIds: [] });
        await respondTo('POST', '/api/sharepoint/slots', 201, { id: 8, url: 'u' });
        await respondTo('GET', '/api/sharepoint/links', 200, []);
        """);

    [Fact]
    public Task Creating_upload_slot_requires_expiry_and_count() => Run(SignedIn("[]") + """
        element('newUploadSlotBtn').click();
        await tick();
        await respondTo('GET', '/api/collections', 200, []);
        element('uploadSlotCountPresets').querySelectorAll('.preset-btn')[0].click();
        element('createSlotBtn').click();
        await tick();
        assert.deepEqual(alerts, ['Please select expiry and max file count.']);
        assert.equal(pending.length, 0);
        """);

    [Fact]
    public Task Creating_upload_slot_failure_alerts_and_keeps_form_open() => Run(SignedIn("[]") + """
        element('newUploadSlotBtn').click();
        await tick();
        await respondTo('GET', '/api/collections', 500);
        element('uploadSlotExpiryPresets').querySelectorAll('.preset-btn')[0].click();
        element('uploadSlotCountPresets').querySelectorAll('.preset-btn')[0].click();
        element('createSlotBtn').click();
        await tick();
        await respondTo('POST', '/api/sharepoint/slots', 400, { message: 'Max file count must be at least 1.' });
        assert.deepEqual(alerts, ['Max file count must be at least 1.']);
        assert.equal(element('createSlotBtn').disabled, false);
        assert.equal(hidden('uploadSlotForm'), false);
        assert.equal(hidden('uploadSlotResult'), true);
        """);

    [Fact]
    public Task Upload_slot_offers_only_collections_the_user_can_add_to_and_sends_the_chosen_ones() => Run(SignedIn("[]") + """
        element('newUploadSlotBtn').click();
        await tick();
        await respondTo('GET', '/api/collections', 200, [
            { id: 1, name: 'Photos <b>', canAdd: true },
            { id: 2, name: 'Read only', canAdd: false },
            { id: 3, name: 'Inbox', canAdd: true }]);
        assert.equal(hidden('uploadSlotCollectionsField'), false);
        const boxes = element('uploadSlotCollections').querySelectorAll('.slot-collection');
        assert.deepEqual(element('uploadSlotCollections').querySelectorAll('span').map(s => s.textContent), ['Photos <b>', 'Inbox']);
        boxes[1].checked = true;
        element('uploadSlotExpiryPresets').querySelectorAll('.preset-btn')[0].click();
        element('uploadSlotCountPresets').querySelectorAll('.preset-btn')[0].click();
        element('createSlotBtn').click();
        await tick();
        assert.deepEqual(JSON.parse(pending[0].options.body).collectionIds, [3]);
        await respondTo('POST', '/api/sharepoint/slots', 201, { id: 8, url: 'u' });
        await respondTo('GET', '/api/sharepoint/links', 200, []);
        """);
}
