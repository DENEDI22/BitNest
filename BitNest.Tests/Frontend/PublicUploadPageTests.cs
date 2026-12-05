namespace BitNest.Tests.Frontend;

// FrontEnd/upload.js: the public upload-slot page, opened as upload.html?token=...
public class PublicUploadPageTests
{
    // A token with characters that must be percent-encoded in the API path.
    private const string Search = "?token=slot%2Ftoken%2B1";
    private const string ApiPath = "/api/share/slot%2Ftoken%2B1";

    private static Task Run(string assertions, string search = Search) =>
        FrontendScript.Run("upload", assertions, search: search);

    private static string Slot(string description = "'Event photos'", string maxFileCount = "5", int uploadCount = 2) => $$"""
        { linkType: 'upload', ownerUsername: 'alice', createdAt: '2026-12-01T10:00:00Z',
          expiresAt: '2026-12-31T10:00:00Z', description: {{description}}, maxFileCount: {{maxFileCount}}, uploadCount: {{uploadCount}} }
        """;

    private const string SelectFile = """
        const file = fakeFile('photo.jpg', 100);
        element('fileInput').files = [file];
        element('fileInput').dispatch('change');
        """;

    [Fact]
    public Task Missing_token_shows_invalid_link_without_requests() => Run("""
        assert.equal(hidden('expiredView'), false);
        assert.equal(hidden('loadingState'), true);
        assert.equal(hidden('uploadView'), true);
        assert.equal(requests.length, 0);
        """, search: "");

    [Fact]
    public Task Valid_slot_shows_details_and_remaining_count() => Run($$"""
        assert.equal(hidden('loadingState'), false);
        assert.equal(header(pending[0], 'Authorization'), null);
        await respondTo('GET', '{{ApiPath}}', 200, {{Slot()}});
        assert.equal(hidden('loadingState'), true);
        assert.equal(hidden('uploadView'), false);
        assert.equal(element('slotHeading').textContent, 'Event photos');
        assert.equal(element('ownerUsername').textContent, 'alice');
        assert.equal(element('createdAt').textContent, 'Dec 1, 2026');
        assert.equal(element('slotDescription').textContent, 'Event photos');
        assert.equal(hidden('metaDescription'), false);
        assert.equal(element('remainingCount').textContent, '3 uploads remaining');
        assert.equal(hidden('metaRemaining'), false);
        """);

    [Fact]
    public Task Slot_without_description_or_limit_hides_those_rows() => Run($$"""
        await respondTo('GET', '{{ApiPath}}', 200, {{Slot(description: "null", maxFileCount: "null", uploadCount: 9)}});
        assert.equal(hidden('uploadView'), false);
        assert.equal(element('slotHeading').textContent, 'Upload Files');
        assert.equal(hidden('metaDescription'), true);
        assert.equal(hidden('metaRemaining'), true);
        """);

    [Theory]
    [InlineData(404, "{}")]
    [InlineData(200, "{ linkType: 'download', fileName: 'x.txt', fileSize: 1, expiresAt: '2026-12-31T10:00:00Z' }")]
    public Task Unknown_expired_or_download_token_shows_invalid_link(int status, string body) => Run($$"""
        await respondTo('GET', '{{ApiPath}}', {{status}}, {{body}});
        assert.equal(hidden('expiredView'), false);
        assert.equal(hidden('uploadView'), true);
        assert.equal(hidden('loadingState'), true);
        """);

    [Fact]
    public Task Network_error_loading_slot_shows_invalid_link() => Run("""
        await failRequest();
        assert.equal(hidden('expiredView'), false);
        assert.equal(hidden('uploadView'), true);
        """);

    [Fact]
    public Task Full_slot_shows_slot_full_view() => Run($$"""
        await respondTo('GET', '{{ApiPath}}', 200, {{Slot(uploadCount: 5)}});
        assert.equal(hidden('slotFullView'), false);
        assert.equal(hidden('uploadView'), true);
        assert.equal(hidden('loadingState'), true);
        """);

    [Fact]
    public Task Upload_posts_file_to_token_endpoint_without_auth_and_counts_down() => Run($$"""
        await respond(200, {{Slot()}});
        {{SelectFile}}
        assert.equal(xhrs.length, 1);
        const xhr = xhrs[0];
        assert.equal(xhr.method, 'POST');
        assert.equal(xhr.path, '{{ApiPath}}/upload');
        assert.deepEqual(xhr.headers, {}, 'the URL token is the only credential');
        assert.equal(xhr.body.get('formFile'), file);
        assert.equal(hidden('progressContainer'), false);
        assert.equal(element('dropzone').classList.contains('uploading'), true);
        xhr.upload.onprogress({ lengthComputable: true, loaded: 25, total: 100 });
        assert.equal(element('progressText').textContent, 'Uploading 25%');
        assert.equal(element('progressBar').style.width, '25%');
        await respondXhr(200, { message: 'File received', id: 'abc' });
        assert.equal(hidden('progressContainer'), true);
        assert.equal(element('dropzone').classList.contains('uploading'), false);
        assert.equal(hidden('successMessage'), false);
        assert.equal(hidden('errorMessage'), true);
        assert.equal(element('fileInput').value, '');
        assert.equal(element('remainingCount').textContent, '2 uploads remaining');
        assert.equal(hidden('uploadView'), false);
        await runTimers();
        assert.equal(hidden('successMessage'), true, 'success message clears itself');
        """);

    [Fact]
    public Task Last_allowed_upload_switches_to_slot_full_view() => Run($$"""
        await respond(200, {{Slot(uploadCount: 4)}});
        assert.equal(element('remainingCount').textContent, '1 uploads remaining');
        {{SelectFile}}
        await respondXhr(200, { message: 'File received' });
        assert.equal(hidden('uploadView'), true);
        assert.equal(hidden('slotFullView'), false);
        """);

    [Fact]
    public Task Conflict_because_slot_filled_meanwhile_switches_to_slot_full_view() => Run($$"""
        await respond(200, {{Slot()}});
        {{SelectFile}}
        await respondXhr(409, { message: 'This upload slot is full' });
        assert.equal(hidden('uploadView'), true);
        assert.equal(hidden('slotFullView'), false);
        assert.equal(hidden('errorMessage'), true);
        """);

    [Theory]
    [InlineData(413)]
    [InlineData(404)]
    [InlineData(500)]
    public Task Rejected_upload_shows_error_and_allows_retry(int status) => Run($$"""
        await respond(200, {{Slot()}});
        {{SelectFile}}
        await respondXhr({{status}}, '');
        assert.equal(hidden('errorMessage'), false);
        assert.equal(hidden('successMessage'), true);
        assert.equal(hidden('uploadView'), false);
        assert.equal(hidden('progressContainer'), true);
        assert.equal(element('dropzone').classList.contains('uploading'), false);
        assert.equal(element('remainingCount').textContent, '3 uploads remaining');
        element('fileInput').dispatch('change');
        assert.equal(hidden('errorMessage'), true, 'a new attempt clears the error');
        await respondXhr(200, {});
        assert.equal(hidden('successMessage'), false);
        """);

    [Fact]
    public Task Connection_error_during_upload_shows_error() => Run($$"""
        await respond(200, {{Slot()}});
        {{SelectFile}}
        await failXhr();
        assert.equal(hidden('errorMessage'), false);
        assert.equal(hidden('progressContainer'), true);
        assert.equal(element('dropzone').classList.contains('uploading'), false);
        """);

    [Fact]
    public Task Dropped_file_is_uploaded() => Run($$"""
        await respond(200, {{Slot()}});
        const file = fakeFile('dropped.txt');
        element('dropzone').dispatch('drop', { dataTransfer: { files: [file] } });
        assert.equal(xhrs.length, 1);
        assert.equal(xhrs[0].body.get('formFile'), file);
        await respondXhr(200, {});
        """);
}
