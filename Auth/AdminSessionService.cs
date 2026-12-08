using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace PgDataHub.Auth;

public sealed class AdminSessionService
{
    public const string CookieName = "pgdh_admin";
    public const string CsrfHeader = "X-PgDataHub-CSRF";
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);
    private const int MaxSessions = 10_000;
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly AuthService _auth;
    private readonly Config.PgDataHubConfig _config;

    public AdminSessionService(AuthService auth, Config.PgDataHubConfig config)
    { _auth = auth; _config = config; }

    public async Task<LoginResult?> LoginAsync(string apiKey, CancellationToken ct)
    {
        if (!_config.Auth.Enabled || string.IsNullOrWhiteSpace(_config.Auth.AdminRole)) return null;
        string credentialHash;
        if (AdminPassword.Verify(_config.AdminPasswordHash, apiKey))
            credentialHash = "password:" + _config.AdminPasswordHash;
        else
        {
            if (!_config.Auth.ApiKey.Enabled) return null;
            var key = await _auth.ResolveApiKeyAsync(apiKey, ct);
            if (key is null || !string.Equals(key.RoleName, _config.Auth.AdminRole, StringComparison.OrdinalIgnoreCase))
                return null;
            credentialHash = key.KeyHash;
        }
        RemoveExpiredSessions();
        if (_sessions.Count >= MaxSessions) return null;
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var csrf = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var expires = DateTimeOffset.UtcNow.Add(Lifetime);
        _sessions[token] = new Session(csrf, credentialHash, expires);
        return new(token, csrf, expires);
    }

    public bool Validate(HttpContext context, bool requireCsrf)
    {
        if (!_config.Auth.Enabled) return false;
        if (!context.Request.Cookies.TryGetValue(CookieName, out var token) ||
            !_sessions.TryGetValue(token, out var session)) return false;
        if (session.Expires <= DateTimeOffset.UtcNow || !IsSessionUsable(session.KeyHash))
        { _sessions.TryRemove(token, out _); return false; }
        return !requireCsrf || CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(session.Csrf),
            System.Text.Encoding.UTF8.GetBytes(context.Request.Headers[CsrfHeader].ToString()));
    }

    public string? GetCsrf(HttpContext context)
    {
        if (!_config.Auth.Enabled) return null;
        if (!context.Request.Cookies.TryGetValue(CookieName, out var token) ||
            !_sessions.TryGetValue(token, out var session) || session.Expires <= DateTimeOffset.UtcNow ||
            !IsSessionUsable(session.KeyHash)) return null;
        return session.Csrf;
    }

    private bool IsSessionUsable(string credentialHash)
    {
        if (credentialHash.StartsWith("password:", StringComparison.Ordinal))
            return !string.IsNullOrEmpty(_config.AdminPasswordHash) &&
                CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(credentialHash["password:".Length..]),
                    System.Text.Encoding.UTF8.GetBytes(_config.AdminPasswordHash));
        return _config.Auth.ApiKey.Enabled && _auth.IsAdminKeyHashUsable(credentialHash);
    }

    public void Logout(HttpContext context)
    {
        if (context.Request.Cookies.TryGetValue(CookieName, out var token)) _sessions.TryRemove(token, out _);
    }

    private void RemoveExpiredSessions()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var item in _sessions)
            if (item.Value.Expires <= now || !IsSessionUsable(item.Value.KeyHash))
                _sessions.TryRemove(item.Key, out _);
    }

    private sealed record Session(string Csrf, string KeyHash, DateTimeOffset Expires);
    public sealed record LoginResult(string Token, string Csrf, DateTimeOffset Expires);
}
