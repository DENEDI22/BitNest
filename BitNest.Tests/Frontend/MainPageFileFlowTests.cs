namespace BitNest.Tests.Frontend;

// File list, delete, pagination, upload, download and share-link flows of FrontEnd/main.js.
public class MainPageFileFlowTests
{
    // Signs in from a persisted session and answers the first file-list and collection requests.
    internal static string SignedIn(string files = "[]",
        string me = "{ id: 7, isAdmin: false, usedBytes: 2048, storageQuotaBytes: 1048576, maxUploadBytes: 4096 }",
        string collections = "[]") => $$"""
        await respondTo('POST', '/auth/refresh', 200, tokens);
        await respondTo('GET', '/auth/me', 200, {{me}});
        await respondTo('GET', '/Storage/1', 200, {{files}});
        await respondTo('GET', '/api/collections', 200, {{collections}});
        """;

    internal const string TwoFiles = """
        [{ Id: 1, FileName: 'report.final.pdf', Size: 1536, IsOwner: true, CanDelete: true, Collections: [] },
         { Id: 2, FileName: 'README', Size: 0, IsOwner: false, CanDelete: false, Collections: [] }]
        """;

    private const string NoImpact = "{ sharedCollections: [], otherSharedCollections: 0, activeShareLinks: 0 }";

    private static Task Run(string assertions) => FrontendScript.Run("main", assertions, persistedSession: true);

    [Fact]
    public Task File_list_renders_names_sizes_and_storage_usage() => Run(SignedIn(TwoFiles) + """
        const rows = element('fileList').children;
        assert.equal(rows.length, 2);
        assert.equal(rows[0].querySelector('.file-name').textContent, 'report.final');
        assert.equal(rows[0].querySelector('.file-extension').textContent, '.pdf');
        assert.equal(rows[0].querySelector('.file-size').textContent, '1.5 KB');
        assert.equal(rows[1].querySelector('.file-name').textContent, 'README');
        assert.equal(rows[1].querySelector('.file-extension').textContent, '');
        assert.equal(rows[1].querySelector('.file-size').textContent, '0 B');
        // Files someone else owns are labelled; owned files are not.
        assert.equal(rows[0].querySelector('.tag'), null);
        assert.equal(rows[1].querySelector('.tag').textContent, 'Shared with you');
        assert.equal(element('storageUsage').textContent, 'Used 2 KB of 1 MB');
        assert.equal(hidden('storageMeter'), false);
        assert.equal(element('storageMeterFill').style.width, '0.2%');
        assert.equal(element('uploadLimitHint').textContent, 'Up to 4 KB per file');
        // A single short page needs no pager.
        assert.equal(element('pageIndicator').textContent, 'Page 1');
        assert.equal(element('prevPageButton').disabled, true);
        assert.equal(element('nextPageButton').disabled, true);
        assert.equal(hidden('filesEmpty'), true);
        """);

    [Fact]
    public Task Storage_usage_without_limits_says_so() => Run(SignedIn(me: "{ id: 7, isAdmin: false, usedBytes: 0 }") + """
        assert.equal(element('storageUsage').textContent, 'Used 0 B (no storage limit)');
        assert.equal(hidden('storageMeter'), true);
        assert.equal(element('uploadLimitHint').textContent, 'Any file size');
        """);

    [Fact]
    public Task Storage_meter_warns_when_the_quota_is_nearly_full() => Run(SignedIn(me: "{ id: 7, usedBytes: 950, storageQuotaBytes: 1000 }") + """
        assert.equal(element('storageMeterFill').style.width, '95.0%');
        assert.equal(element('storageMeter').dataset.level, 'full');
        """);

    [Fact]
    public Task Pager_shows_the_page_and_enables_only_possible_moves() => Run(SignedIn() + """
        const fullPage = Array.from({ length: 50 }, (_, i) => ({ Id: i + 1, FileName: `f${i}.txt`, Size: 1, IsOwner: true }));
        await window.nextPage();
        assert.equal(element('pageIndicator').textContent, 'Page 2');
        await respond(200, fullPage);
        assert.equal(element('prevPageButton').disabled, false);
        assert.equal(element('nextPageButton').disabled, false);
        assert.equal(hidden('filesEmpty'), true);

        await window.nextPage();
        await respond(200, []);
        assert.equal(element('pageIndicator').textContent, 'Page 3');
        assert.equal(element('nextPageButton').disabled, true);
        assert.equal(hidden('filesEmpty'), false);
        assert.equal(element('filesEmpty').textContent, 'No more files.');
        """);

    [Fact]
    public Task Delete_action_is_offered_only_for_files_the_user_may_delete() => Run(SignedIn(TwoFiles) + """
        const rows = element('fileList').children;
        assert.deepEqual(menuLabels(rows[0]), ['Download', 'Share', 'Collections', 'Delete']);
        assert.deepEqual(menuLabels(rows[1]), ['Download', 'Share', 'Collections']);
        """);

    [Fact]
    public Task File_actions_open_from_the_dots_button_or_a_right_click_and_close_again() => Run(SignedIn(TwoFiles) + """
        const rows = element('fileList').children;
        const menu = element('actionMenu');
        assert.equal(hidden('actionMenu'), true);
        assert.deepEqual(buttonLabels(rows[0].querySelector('.file-controls')), [''], 'only the dots button is on the row');
        assert.equal(rows[0].querySelector('.menu-trigger').getAttribute('aria-label'), 'Actions for report.final.pdf');

        // A right click opens the menu at the pointer, kept inside the window.
        let prevented = false;
        rows[1].dispatch('contextmenu', { clientX: 5000, clientY: 40, preventDefault() { prevented = true; } });
        assert.equal(prevented, true, 'the browser menu is replaced');
        assert.equal(hidden('actionMenu'), false);
        assert.deepEqual(buttonLabels(menu), ['Download', 'Share', 'Collections']);
        assert.equal(menu.style.left, '1272px');
        assert.equal(menu.style.top, '40px');

        // A click elsewhere closes it; a click inside does not.
        documentEvents.dispatch('click', { target: menu });
        assert.equal(hidden('actionMenu'), false);
        documentEvents.dispatch('click', { target: element('fileList') });
        assert.equal(hidden('actionMenu'), true);

        // Escape closes it, and so does the dots button that opened it.
        openMenu(rows[0]);
        assert.equal(menu.querySelectorAll('.menu-item').map(b => b.dataset.tone ?? null).at(-1), 'danger');
        documentEvents.dispatch('keydown', { key: 'Escape' });
        assert.equal(hidden('actionMenu'), true);
        assert.equal(rows[0].querySelector('.menu-trigger').getAttribute('aria-expanded'), 'false');
        openMenu(rows[0]);
        rows[0].querySelector('.menu-trigger').click();
        assert.equal(hidden('actionMenu'), true);

        // Choosing an entry closes the menu and runs it.
        action(rows[0], 'Share').click();
        assert.equal(hidden('actionMenu'), true);
        assert.equal(element('shareLinkModal').style.display, 'flex');
        """);

    [Fact]
    public Task Successful_delete_reloads_the_list_and_storage_usage() => Run(SignedIn(TwoFiles) + $$"""
        action(element('fileList').children[0], 'Delete').click();
        await tick();
        assert.equal(header(pending[0], 'Authorization'), 'Bearer ' + tokens.accessToken);
        await respondTo('GET', '/Storage/1/deletion-impact', 200, {{NoImpact}});
        // Nobody else is affected, so there is nothing to confirm.
        assert.deepEqual(confirms, []);
        await respondTo('DELETE', '/Storage/1', 204);
        assert.deepEqual(pending.map(r => r.method + ' ' + r.path), ['GET /Storage/1', 'GET /auth/me', 'GET /api/collections']);
        await respond(200, [{ Id: 2, FileName: 'README', Size: 0, IsOwner: false }]);
        await respond(200, { id: 7, isAdmin: false, usedBytes: 512, storageQuotaBytes: 1048576 });
        await respond(200, []);
        assert.equal(element('fileList').children.length, 1);
        assert.equal(element('fileList').querySelector('.file-name').textContent, 'README');
        assert.equal(element('storageUsage').textContent, 'Used 512 B of 1 MB');
        assert.equal(hidden('filesView'), false);
        assert.deepEqual(alerts, []);
        """);

    [Fact]
    public Task Delete_forbidden_for_non_owner_shows_server_message_not_404_view() => Run(SignedIn(TwoFiles) + """
        const deletion = deleteFile(2);
        await tick();
        await respondTo('GET', '/Storage/2/deletion-impact', 403, { code: 'not_owner', message: 'Only the uploader can delete this file.' });
        await deletion;
        assert.deepEqual(alerts, ['Only the uploader can delete this file.']);
        assert.equal(hidden('file404View'), true);
        assert.equal(hidden('filesView'), false);
        assert.equal(hidden('appContainer'), false);
        assert.equal(element('fileList').children.length, 2, 'list is left as it was');
        assert.equal(requests.length, 5, 'no delete and no reload after a refused delete');
        """);

    [Fact]
    public Task Delete_forbidden_without_body_uses_fallback_message() => Run(SignedIn(TwoFiles) + $$"""
        const deletion = deleteFile(1);
        await tick();
        await respondTo('GET', '/Storage/1/deletion-impact', 200, {{NoImpact}});
        await respondTo('DELETE', '/Storage/1', 403);
        await deletion;
        assert.deepEqual(alerts, ['You are not allowed to delete this file.']);
        assert.equal(hidden('file404View'), true);
        """);

    [Fact]
    public Task Pagination_requests_next_and_previous_pages_and_never_goes_below_one() => Run(SignedIn() + """
        const pageAfter = async action => {
            await action();
            const path = pending[0].path;
            await respond(200, []);
            return path;
        };
        assert.equal(await pageAfter(window.nextPage), '/Storage/2');
        assert.equal(await pageAfter(window.nextPage), '/Storage/3');
        assert.equal(await pageAfter(window.prevPage), '/Storage/2');
        assert.equal(await pageAfter(window.prevPage), '/Storage/1');
        assert.equal(await pageAfter(window.prevPage), '/Storage/1');
        assert.ok(requests.slice(3).every(r => header(r, 'Authorization') === 'Bearer ' + tokens.accessToken));
        """);

    [Fact]
    public Task Upload_posts_the_selected_file_shows_progress_and_reloads_on_success() => Run(SignedIn() + """
        const file = fakeFile('notes.txt', 100);
        element('fileInput').files = [file];
        // Browsers fire both events for one selection; it must still upload once.
        element('fileInput').dispatch('input');
        element('fileInput').dispatch('change');
        await runTimers();
        assert.equal(xhrs.length, 1);
        const xhr = xhrs[0];
        assert.equal(xhr.method, 'POST');
        assert.equal(xhr.path, '/Storage');
        assert.equal(xhr.headers.Authorization, 'Bearer ' + tokens.accessToken);
        assert.equal(xhr.body.get('formFile'), file);
        assert.equal(element('dropZone').classList.contains('uploading'), true);
        assert.equal(element('uploadProgress').classList.contains('hidden'), false);
        xhr.upload.onprogress({ lengthComputable: true, loaded: 50, total: 100 });
        assert.equal(element('uploadProgressText').textContent, 'Uploading 50%');
        assert.equal(element('uploadProgressBar').style.width, '50%');
        await respondXhr(200);
        assert.equal(element('dropZone').classList.contains('uploading'), false);
        assert.equal(element('uploadProgress').classList.contains('hidden'), true);
        assert.equal(element('fileInput').value, '');
        assert.deepEqual(pending.map(r => r.method + ' ' + r.path), ['GET /Storage/1', 'GET /auth/me', 'GET /api/collections']);
        assert.equal(xhr.body.get('collectionIds'), null, 'uploads in Unsorted go into no collection');
        await respond(200, [{ Id: 3, FileName: 'notes.txt', Size: 100, IsOwner: true }]);
        await respond(200, { id: 7, isAdmin: false, usedBytes: 2148, storageQuotaBytes: 1048576, maxUploadBytes: 4096 });
        await respond(200, []);
        assert.equal(element('fileList').querySelector('.file-name').textContent, 'notes');
        assert.equal(element('storageUsage').textContent, 'Used 2.1 KB of 1 MB');
        assert.deepEqual(alerts, []);
        """);

    [Theory]
    [InlineData("{ code: 'file_too_large', message: 'Files may be at most 4096 bytes.', maxUploadBytes: 4096 }", "Files may be at most 4096 bytes.")]
    [InlineData("{ code: 'quota_exceeded', message: 'Not enough storage space left in your quota.', usedBytes: 2048, quotaBytes: 1048576 }", "Not enough storage space left in your quota.")]
    [InlineData("'<html>413 Request Entity Too Large</html>'", "The file is larger than the server accepts.")]
    public Task Upload_rejected_with_413_shows_the_reason_and_resets(string body, string expectedAlert) => Run(SignedIn() + $$"""
        element('fileInput').files = [fakeFile('big.bin', 4000)];
        element('fileInput').dispatch('change');
        await runTimers();
        await respondXhr(413, {{body}});
        assert.deepEqual(alerts, [{{System.Text.Json.JsonSerializer.Serialize(expectedAlert)}}]);
        assert.equal(element('dropZone').classList.contains('uploading'), false);
        assert.equal(element('uploadProgress').classList.contains('hidden'), true);
        assert.equal(element('fileInput').value, '');
        assert.equal(hidden('appContainer'), false);
        """);

    [Fact]
    public Task Upload_connection_drop_reports_possible_size_limit() => Run(SignedIn() + """
        element('fileInput').files = [fakeFile('big.bin', 4000)];
        element('fileInput').dispatch('change');
        await runTimers();
        await failXhr();
        assert.deepEqual(alerts, ["Upload failed. The file may exceed the server's size limit, or the connection was lost."]);
        assert.equal(element('dropZone').classList.contains('uploading'), false);
        """);

    [Theory]
    [InlineData("{ id: 7, usedBytes: 0, maxUploadBytes: 4096 }", 5000, "This file is too large. The limit is 4 KB per file.")]
    [InlineData("{ id: 7, usedBytes: 1046528, storageQuotaBytes: 1048576 }", 4000, "Not enough space in your storage quota: 1022 KB of 1 MB used.")]
    public Task Upload_over_known_limits_is_refused_before_sending(string me, int size, string expectedAlert) =>
        Run(SignedIn(me: me) + $$"""
        element('fileInput').files = [fakeFile('big.bin', {{size}})];
        element('fileInput').dispatch('change');
        await runTimers();
        assert.equal(xhrs.length, 0);
        assert.deepEqual(alerts, [{{System.Text.Json.JsonSerializer.Serialize(expectedAlert)}}]);
        assert.equal(element('fileInput').value, '');
        """);

    [Fact]
    public Task Download_navigates_to_download_endpoint_with_access_token() => Run(SignedIn(TwoFiles) + """
        action(element('fileList').children[1], 'Download').click();
        await tick();
        assert.equal(window.location.href,
            'http://localhost:3000/Storage/download/2?token=' + encodeURIComponent(tokens.accessToken));
        assert.equal(pending.length, 0, 'download is a navigation, not a fetch');
        """);

    [Theory]
    [InlineData("UTC")]
    [InlineData("Europe/Kyiv")]
    [InlineData("America/Los_Angeles")]
    public Task Share_link_preset_expiry_is_sent_as_the_chosen_duration_in_any_timezone(string timeZone) =>
        Run(SignedIn(TwoFiles) + $$"""
        process.env.TZ = '{{timeZone}}';
        action(element('fileList').children[0], 'Share').click();
        assert.equal(element('shareLinkModal').style.display, 'flex');
        assert.equal(element('shareFileName').textContent, 'report.final.pdf');
        element('shareExpiryPresets').querySelectorAll('.preset-btn').find(b => b.dataset.hours === '1').click();
        const before = Date.now();
        element('createLinkBtn').click();
        await tick();
        assert.equal(element('shareErrorMsg').textContent, '');
        assert.equal(header(pending[0], 'Authorization'), 'Bearer ' + tokens.accessToken);
        assert.equal(header(pending[0], 'Content-Type'), 'application/json');
        const sent = JSON.parse(pending[0].options.body);
        assert.equal(sent.fileId, 1);
        const minutesAhead = (Date.parse(sent.expiresAt) - before) / 60000;
        assert.ok(minutesAhead > 58 && minutesAhead <= 60, 'expiry should be ~1 hour ahead, was ' + minutesAhead + ' minutes');
        await respondTo('POST', '/api/sharepoint/links', 201, { id: 9, url: 'https://public.example/share.html?token=t', expiresAt: sent.expiresAt });
        assert.equal(element('generatedLinkUrl').value, 'https://public.example/share.html?token=t');
        assert.equal(element('generatedLinkContainer').style.display, 'block');
        """);

    [Fact]
    public Task Share_link_error_shows_server_message_in_modal() => Run(SignedIn(TwoFiles) + """
        action(element('fileList').children[0], 'Share').click();
        element('createLinkBtn').click();
        await tick();
        await respondTo('POST', '/api/sharepoint/links', 400, { message: 'Expiry date must be in the future.' });
        assert.equal(element('shareErrorMsg').textContent, 'Expiry date must be in the future.');
        assert.equal(element('shareErrorMsg').classList.contains('hidden'), false);
        assert.equal(element('generatedLinkContainer').style.display, 'none');
        """);
}
