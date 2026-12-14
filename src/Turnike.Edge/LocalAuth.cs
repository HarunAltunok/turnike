using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Turnike.Core.Security;

namespace Turnike.Edge;

public sealed class LocalUserOptions
{
    public string Username { get; set; } = "";

    /// <summary><c>turnike-tool hash-password</c> çıktısı (PBKDF2). Düz parola yapılandırmaya yazılmaz.</summary>
    public string PasswordHash { get; set; } = "";

    /// <summary>viewer, operator veya tenant_admin.</summary>
    public string Role { get; set; } = Roles.Viewer;
}

/// <summary>
/// Yerel panel girişi. WAN kesikken de çalışmalı (Master 12.2): kullanıcılar Edge yapılandırmasında özet olarak
/// durur, oturumlar bellektedir (yeniden başlatmada yeniden giriş gerekir). Ardışık hatalı girişler hesabı kısa süre kilitler.
/// </summary>
public sealed class LocalSessions(IOptions<EdgeOptions> options, TimeProvider time)
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Failures, DateTimeOffset? LockedUntil)> _failures = new(StringComparer.OrdinalIgnoreCase);

    public sealed record Session(string Username, string Role, DateTimeOffset ExpiresAt);

    public (string Token, Session Session)? Login(string username, string password)
    {
        var now = time.GetUtcNow();
        var user = options.Value.Users.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        var f = _failures.GetValueOrDefault(username ?? "");
        if (f.LockedUntil > now)
        {
            return null;
        }

        if (user is null)
        {
            PasswordHasher.BurnEquivalentTime();
            return null;
        }

        if (!PasswordHasher.Verify(password, user.PasswordHash) || !Roles.IsKnown(user.Role) || user.Role == Roles.PlatformAdmin)
        {
            var failures = f.Failures + 1;
            _failures[user.Username] = failures >= options.Value.MaxFailedLogins ? (0, now.AddMinutes(5)) : (failures, null);
            return null;
        }

        _failures.TryRemove(user.Username, out _);
        foreach (var expired in _sessions.Where(s => s.Value.ExpiresAt <= now).Select(s => s.Key).ToList())
        {
            _sessions.TryRemove(expired, out _);
        }

        var token = Secrets.NewToken();
        var session = new Session(user.Username, user.Role, now.AddHours(options.Value.SessionHours));
        _sessions[Secrets.HashToken(token)] = session;
        return (token, session);
    }

    public Session? Validate(string token)
    {
        if (!_sessions.TryGetValue(Secrets.HashToken(token), out var s))
        {
            return null;
        }

        // Kullanıcı yapılandırmadan silindiyse veya rolü değiştiyse oturum geçersiz.
        var user = options.Value.Users.FirstOrDefault(u => string.Equals(u.Username, s.Username, StringComparison.OrdinalIgnoreCase));
        return s.ExpiresAt > time.GetUtcNow() && user is not null && user.Role == s.Role ? s : null;
    }

    public void Logout(string token) => _sessions.TryRemove(Secrets.HashToken(token), out _);
}

public sealed class LocalAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e,
    LocalSessions sessions, IOptions<EdgeOptions> edge)
    : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    public const string SchemeName = "Local";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var s = sessions.Validate(header["Bearer ".Length..].Trim());
            return Task.FromResult(s is null
                ? AuthenticateResult.Fail("Oturum geçersiz.")
                : Success(s.Username, s.Role));
        }

        if (Request.Headers.ContainsKey("X-Admin-Key"))
        {
            // Betikler ve kurulum için servis anahtarı: saha sorumlusu yetkisi. Boş anahtar her zaman reddedilir.
            var key = edge.Value.AdminKey;
            return Task.FromResult(!string.IsNullOrEmpty(key) && Secrets.FixedEquals(Request.Headers["X-Admin-Key"].ToString(), key)
                ? Success("admin-key", Roles.Operator)
                : AuthenticateResult.Fail("Geçersiz yönetim anahtarı."));
        }

        return Task.FromResult(AuthenticateResult.NoResult());
    }

    private AuthenticateResult Success(string name, string role) => AuthenticateResult.Success(new AuthenticationTicket(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, role)], Scheme.Name)), Scheme.Name));
}
