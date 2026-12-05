using System.Text.Json;
using BitNest.Tests.Frontend;

namespace BitNest.Tests.Auth;

public class AuthFrontendFlowTests
{
    [Theory]
    [InlineData(200)]
    [InlineData(401)]
    public Task Startup_requires_auth_resolution_before_file_ui(int profileStatus) =>
        FrontendScript.Run("main", $$"""
            assert.equal(hidden('appContainer'), true);
            assert.equal(hidden('authLoadingGate'), false);
            assert.deepEqual(requests.map(r => r.path), ['/auth/refresh']);
            await respond(200, tokens);
            assert.equal(pending[0].path, '/auth/me');
            assert.equal(pending[0].options.headers.get('Authorization'), 'Bearer ' + tokens.accessToken);
            assert.equal(hidden('appContainer'), true);
            assert.equal(requests.some(r => r.path.startsWith('/Storage')), false);
            await respond({{profileStatus}}, { id: 7, isAdmin: false });
            if ({{profileStatus}} === 200) {
                assert.equal(hidden('appContainer'), false);
                assert.equal(hidden('filesView'), false);
                assert.equal(pending[0].path, '/Storage/1');
                await respond(200, []);
                await respondTo('GET', '/api/collections', 200, []);
            } else {
                assert.equal(hidden('appContainer'), true);
                assert.equal(hidden('authContainer'), false);
                assert.equal(requests.some(r => r.path.startsWith('/Storage')), false);
                assert.equal(pending[0].path, '/auth/config');
                await respond(200, { signupEnabled: false });
            }
            """, persistedSession: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Startup_without_session_shows_login_and_signup_only_when_enabled(bool signupEnabled) =>
        FrontendScript.Run("main", $$"""
            assert.equal(hidden('authContainer'), false);
            assert.equal(hidden('appContainer'), true);
            assert.equal(hidden('authLoadingGate'), true);
            assert.equal(hidden('signupButton'), true);
            assert.deepEqual(requests.map(r => r.path), ['/auth/config']);
            await respond(200, { signupEnabled: {{JsonSerializer.Serialize(signupEnabled)}} });
            assert.equal(hidden('signupButton'), {{JsonSerializer.Serialize(!signupEnabled)}});
            assert.equal(requests.some(r => r.path.startsWith('/Storage')), false);
            """);

    [Fact]
    public Task Signup_button_stays_hidden_when_config_request_fails() =>
        FrontendScript.Run("main", """
            await respond(500, {});
            assert.equal(hidden('signupButton'), true);
            """);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Login_submits_remember_me_and_enters_app_state(bool rememberMe) =>
        FrontendScript.Run("main", $$"""
            await respond(200, { signupEnabled: false });
            element('authUsername').value = ' alice ';
            element('authPassword').value = 'password123';
            element('rememberMe').checked = {{JsonSerializer.Serialize(rememberMe)}};
            element('loginButton').listeners.click();
            assert.equal(pending[0].path, '/auth/login');
            assert.equal(pending[0].options.method, 'POST');
            assert.deepEqual(JSON.parse(pending[0].options.body), {
                username: 'alice', password: 'password123', rememberMe: {{JsonSerializer.Serialize(rememberMe)}}
            });
            assert.equal(hidden('appContainer'), true);
            await respond(200, tokens);
            assert.equal(pending[0].path, '/auth/me');
            await respond(200, { id: 7, isAdmin: false });
            assert.equal(hidden('authContainer'), true);
            assert.equal(hidden('appContainer'), false);
            assert.equal(hidden('filesView'), false);
            assert.equal(element('loginButton').disabled, false);
            assert.equal(window.localStorage.getItem('bitnest.refresh.local'), {{(rememberMe ? "tokens.refreshToken" : "null")}});
            assert.equal(window.sessionStorage.getItem('bitnest.refresh.session'), {{(rememberMe ? "null" : "tokens.refreshToken")}});
            assert.equal(pending[0].path, '/Storage/1');
            assert.equal(pending[0].options.headers.get('Authorization'), 'Bearer ' + tokens.accessToken);
            await respond(200, []);
            await respondTo('GET', '/api/collections', 200, []);
            """);

    [Fact]
    public Task Logout_resets_auth_state_and_shows_confirmation() =>
        FrontendScript.Run("main", """
            await respond(200, tokens);
            await respond(200, { id: 7, isAdmin: true });
            await respond(200, []);
            await respondTo('GET', '/api/collections', 200, []);
            element('logoutButton').listeners.click();
            assert.equal(pending[0].path, '/auth/logout');
            assert.equal(pending[0].options.method, 'POST');
            assert.deepEqual(JSON.parse(pending[0].options.body), { refreshToken: tokens.refreshToken });
            await respond(200, {});
            assert.equal(authState.accessToken, '');
            assert.equal(authState.refreshToken, '');
            assert.equal(window.localStorage.getItem('bitnest.refresh.local'), null);
            assert.equal(window.sessionStorage.getItem('bitnest.refresh.session'), null);
            assert.equal(hidden('appContainer'), true);
            assert.equal(hidden('headerNav'), true);
            assert.equal(hidden('authContainer'), false);
            assert.equal(element('authInlineMessage').textContent, 'Signed out.');
            assert.equal(pending[0].path, '/auth/config');
            await respond(200, { signupEnabled: false });
            """, persistedSession: true);
}
