namespace BitNest.Tests.Frontend;

// FrontEnd/share.js: the public download page, opened as share.html?token=...
public class PublicSharePageTests
{
    private const string Search = "?token=share%2Ftoken%2B1";
    private const string ApiPath = "/api/share/share%2Ftoken%2B1";

    private static Task Run(string assertions, string search = Search) =>
        FrontendScript.Run("share", assertions, search: search);

    [Fact]
    public Task Missing_token_shows_invalid_link_without_requests() => Run("""
        assert.equal(hidden('expiredView'), false);
        assert.equal(hidden('loadingState'), true);
        assert.equal(hidden('downloadView'), true);
        assert.equal(requests.length, 0);
        """, search: "");

    [Fact]
    public Task Valid_link_shows_file_and_download_points_at_token_endpoint() => Run($$"""
        assert.equal(hidden('loadingState'), false);
        assert.equal(header(pending[0], 'Authorization'), null);
        await respondTo('GET', '{{ApiPath}}', 200,
            { linkType: 'download', fileName: 'photo.jpg', fileSize: 2048, expiresAt: '2026-12-31T10:00:00Z' });
        assert.equal(hidden('loadingState'), true);
        assert.equal(hidden('downloadView'), false);
        assert.equal(hidden('expiredView'), true);
        assert.equal(element('fileName').textContent, 'photo.jpg');
        assert.equal(element('fileSize').textContent, '2 KB');
        assert.equal(element('expiresAt').textContent, new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' }).format(new Date('2026-12-31T10:00:00Z')));
        element('downloadBtn').click();
        assert.equal(window.location.href, 'http://localhost:3000{{ApiPath}}/download');
        assert.equal(pending.length, 0, 'download is a navigation, not a fetch');
        """);

    [Fact]
    public Task Collection_link_lists_its_files_and_downloads_each_one() => Run($$"""
        await respondTo('GET', '{{ApiPath}}', 200, { linkType: 'collection', title: 'Trip <2026>', expiresAt: '2026-12-31T10:00:00Z',
            files: [{ id: 11, fileName: 'a.jpg', fileSize: 1024 }, { id: 12, fileName: 'b.txt', fileSize: 1024 }] });
        assert.equal(hidden('collectionView'), false);
        assert.equal(hidden('downloadView'), true);
        assert.equal(hidden('loadingState'), true);
        assert.equal(element('collectionTitle').textContent, 'Trip <2026>');
        assert.equal(element('collectionSummary').textContent, '2 files, 2 KB');
        const rows = element('sharedFileList').children;
        assert.deepEqual(rows.map(r => r.querySelector('.shared-file-name').textContent), ['a.jpg', 'b.txt']);
        button(rows[1], 'Download').click();
        assert.equal(window.location.href, 'http://localhost:3000{{ApiPath}}/files/12/download');
        assert.equal(pending.length, 0);
        """);

    [Theory]
    [InlineData(404, "{}")]
    [InlineData(500, "{}")]
    // An upload-slot token is not a download link: upload.html is its page.
    [InlineData(200, "{ linkType: 'collection', title: 'Empty', expiresAt: '2026-12-31T10:00:00Z', files: [] }")]
    [InlineData(200, "{ linkType: 'upload', ownerUsername: 'alice', createdAt: '2026-12-01T10:00:00Z', expiresAt: '2026-12-31T10:00:00Z', description: null, maxFileCount: 5, uploadCount: 0 }")]
    public Task Unknown_expired_or_non_download_token_shows_invalid_link(int status, string body) => Run($$"""
        await respondTo('GET', '{{ApiPath}}', {{status}}, {{body}});
        assert.equal(hidden('expiredView'), false);
        assert.equal(hidden('downloadView'), true);
        assert.equal(hidden('loadingState'), true);
        """);

    [Fact]
    public Task Network_error_loading_link_shows_invalid_link() => Run("""
        await failRequest();
        assert.equal(hidden('expiredView'), false);
        assert.equal(hidden('downloadView'), true);
        """);
}
