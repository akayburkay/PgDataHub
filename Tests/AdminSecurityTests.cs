using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using PgDataHub.Auth;
using PgDataHub.Config;

namespace PgDataHub.Tests;

public sealed class AdminSecurityTests
{
    [Fact]
    public async Task Installed_admin_password_opens_session_without_api_key_access()
    {
        const string password = "a secure local password 2026";
        await using var api = new ApiRegressionTests.TestApi(c => {
            c.Auth.AdminRole = "reader";
            c.AdminPasswordHash = AdminPassword.Hash(password);
            c.Auth.ApiKey.Enabled = false;
        });
        using var client = Client(api);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/admin/session", new { apiKey = "wrong password" })).StatusCode);
        using var login = await client.PostAsJsonAsync("/admin/session", new { apiKey = password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/auth/roles")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/")).StatusCode);
        client.DefaultRequestHeaders.Add("X-API-Key", password);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/functions")).StatusCode);
    }

    private static HttpClient Client(ApiRegressionTests.TestApi api, bool redirects = false)
        => api.Factory.CreateClient(new WebApplicationFactoryClientOptions {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = redirects
        });

    [Fact]
    public async Task Anonymous_and_direct_api_keys_cannot_access_admin_apis_or_panel_assets()
    {
        await using var api = new ApiRegressionTests.TestApi(c => c.Auth.AdminRole = "reader");
        using var client = Client(api);
        foreach (var path in new[] { "/admin/", "/admin/index.html" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.EndsWith("/admin/login.html", response.Headers.Location!.ToString());
        }
        foreach (var path in new[] { "/admin/admin.js", "/admin/config", "/admin/config/lookup",
            "/admin/config/metadata-listener", "/auth/roles", "/auth/apikeys" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        using var loginPage = await client.GetAsync("/admin/login.html");
        Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
        var loginMarkup = await loginPage.Content.ReadAsStringAsync();
        Assert.Contains("id=\"adminLogin\"", loginMarkup);
        Assert.DoesNotContain("id=\"roles\"", loginMarkup);
        Assert.DoesNotContain("window.fetch=", loginMarkup);
        // Even a valid admin API key is not a browser session.
        client.DefaultRequestHeaders.Add("X-API-Key", api.Key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/roles")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync("/auth/roles/intruder", new { collectionsAllow = new[] { "*" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync("/auth/apikeys/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync("/admin/config", new { })).StatusCode);
    }

    [Fact]
    public async Task Non_admin_and_invalid_keys_cannot_create_sessions()
    {
        await using var api = new ApiRegressionTests.TestApi();
        using var client = Client(api);
        foreach (var key in new[] { "", "invalid-admin-key", api.Key })
        {
            using var response = await client.PostAsJsonAsync("/admin/session", new { apiKey = key });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }
    }

    [Fact]
    public async Task Valid_session_requires_csrf_and_revocation_terminates_access()
    {
        await using var api = new ApiRegressionTests.TestApi(c => c.Auth.AdminRole = "reader");
        using var client = Client(api);
        using var login = await client.PostAsJsonAsync("/admin/session", new { apiKey = api.Key });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        using var json = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var csrf = json.RootElement.GetProperty("csrfToken").GetString();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/auth/roles")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/admin.js")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync("/auth/roles/editor", new { })).StatusCode);
        client.DefaultRequestHeaders.Add("X-PgDataHub-CSRF", "wrong-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync("/auth/roles/editor", new { })).StatusCode);
        client.DefaultRequestHeaders.Remove("X-PgDataHub-CSRF");
        client.DefaultRequestHeaders.Add("X-PgDataHub-CSRF", csrf);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync("/auth/roles/editor", new { collectionsAllow = new[] { "public.orders" } })).StatusCode);
        await api.Factory.Services.GetRequiredService<AuthService>().RevokeKeyAsync(1);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/roles")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/admin/")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/session")).StatusCode);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Disabling_auth_or_api_keys_prevents_admin_login(bool authEnabled, bool keysEnabled)
    {
        await using var api = new ApiRegressionTests.TestApi(c => {
            c.Auth.AdminRole = "reader"; c.Auth.Enabled = authEnabled; c.Auth.ApiKey.Enabled = keysEnabled;
        });
        using var client = Client(api);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/admin/session", new { apiKey = api.Key })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/roles")).StatusCode);
    }

    [Fact]
    public async Task Production_admin_login_rejects_plain_http_and_forged_session_cookie()
    {
        await using var api = new ApiRegressionTests.TestApi(c => c.Auth.AdminRole = "reader");
        using var client = api.Factory.CreateClient(new WebApplicationFactoryClientOptions {
            BaseAddress = new Uri("http://localhost"), AllowAutoRedirect = false, HandleCookies = false
        });
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/admin/session", new { apiKey = api.Key })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/admin/login.html")).StatusCode);
        client.DefaultRequestHeaders.Add("Cookie", "pgdh_admin=forged");
        client.DefaultRequestHeaders.Add("X-PgDataHub-CSRF", "forged");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/roles")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync("/admin/session")).StatusCode);
    }

    [Fact]
    public async Task Logout_invalidates_cookie_and_anonymous_default_role_cannot_manage()
    {
        await using var api = new ApiRegressionTests.TestApi(c => { c.Auth.AdminRole = "reader"; c.Auth.DefaultRole = "reader"; });
        using var client = Client(api);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/roles")).StatusCode);
        using var login = await client.PostAsJsonAsync("/admin/session", new { apiKey = api.Key });
        using var json = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Add("X-PgDataHub-CSRF", json.RootElement.GetProperty("csrfToken").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/admin/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/roles")).StatusCode);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("expired")]
    [InlineData("auth-off")]
    [InlineData("keys-off")]
    public async Task Existing_sessions_fail_closed_after_security_configuration_changes(string change)
    {
        await using var api = new ApiRegressionTests.TestApi(c => c.Auth.AdminRole = "reader");
        using var client = Client(api);
        using var login = await client.PostAsJsonAsync("/admin/session", new { apiKey = api.Key });
        login.EnsureSuccessStatusCode();
        var auth = api.Factory.Services.GetRequiredService<AuthService>();
        var config = api.Factory.Services.GetRequiredService<PgDataHubConfig>();
        if (change == "disabled") await auth.UpdateKeyAsync(1, false, null);
        if (change == "expired") await auth.UpdateKeyAsync(1, true, DateTimeOffset.UtcNow.AddMinutes(-1));
        if (change == "auth-off") config.Auth.Enabled = false;
        if (change == "keys-off") config.Auth.ApiKey.Enabled = false;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/roles")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/admin.js")).StatusCode);
    }
}
